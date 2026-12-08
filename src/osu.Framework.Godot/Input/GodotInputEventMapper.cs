// Licensed under the MIT Licence.

using Godot;
using osu.Framework.Input;
using osu.Framework.Input.Bindings;
using GodotKey = Godot.Key;
using GodotMouseButton = Godot.MouseButton;
using OsuKey = osuTK.Input.Key;
using OsuMouseButton = osuTK.Input.MouseButton;

namespace osu.Framework.Godot.Input
{
    public static class GodotInputEventMapper
    {
        public static OsuKey ToOsuKey(InputEventKey keyEvent)
        {
            GodotKey code = keyEvent.PhysicalKeycode != GodotKey.None ? keyEvent.PhysicalKeycode : keyEvent.Keycode;
            bool rightSide = keyEvent.Location == KeyLocation.Right;

            switch (code)
            {
                case GodotKey.A: return OsuKey.A;
                case GodotKey.B: return OsuKey.B;
                case GodotKey.C: return OsuKey.C;
                case GodotKey.D: return OsuKey.D;
                case GodotKey.E: return OsuKey.E;
                case GodotKey.F: return OsuKey.F;
                case GodotKey.G: return OsuKey.G;
                case GodotKey.H: return OsuKey.H;
                case GodotKey.I: return OsuKey.I;
                case GodotKey.J: return OsuKey.J;
                case GodotKey.K: return OsuKey.K;
                case GodotKey.L: return OsuKey.L;
                case GodotKey.M: return OsuKey.M;
                case GodotKey.N: return OsuKey.N;
                case GodotKey.O: return OsuKey.O;
                case GodotKey.P: return OsuKey.P;
                case GodotKey.Q: return OsuKey.Q;
                case GodotKey.R: return OsuKey.R;
                case GodotKey.S: return OsuKey.S;
                case GodotKey.T: return OsuKey.T;
                case GodotKey.U: return OsuKey.U;
                case GodotKey.V: return OsuKey.V;
                case GodotKey.W: return OsuKey.W;
                case GodotKey.X: return OsuKey.X;
                case GodotKey.Y: return OsuKey.Y;
                case GodotKey.Z: return OsuKey.Z;

                case GodotKey.Key0: return OsuKey.Number0;
                case GodotKey.Key1: return OsuKey.Number1;
                case GodotKey.Key2: return OsuKey.Number2;
                case GodotKey.Key3: return OsuKey.Number3;
                case GodotKey.Key4: return OsuKey.Number4;
                case GodotKey.Key5: return OsuKey.Number5;
                case GodotKey.Key6: return OsuKey.Number6;
                case GodotKey.Key7: return OsuKey.Number7;
                case GodotKey.Key8: return OsuKey.Number8;
                case GodotKey.Key9: return OsuKey.Number9;

                case GodotKey.F1: return OsuKey.F1;
                case GodotKey.F2: return OsuKey.F2;
                case GodotKey.F3: return OsuKey.F3;
                case GodotKey.F4: return OsuKey.F4;
                case GodotKey.F5: return OsuKey.F5;
                case GodotKey.F6: return OsuKey.F6;
                case GodotKey.F7: return OsuKey.F7;
                case GodotKey.F8: return OsuKey.F8;
                case GodotKey.F9: return OsuKey.F9;
                case GodotKey.F10: return OsuKey.F10;
                case GodotKey.F11: return OsuKey.F11;
                case GodotKey.F12: return OsuKey.F12;
                case GodotKey.F13: return OsuKey.F13;
                case GodotKey.F14: return OsuKey.F14;
                case GodotKey.F15: return OsuKey.F15;
                case GodotKey.F16: return OsuKey.F16;
                case GodotKey.F17: return OsuKey.F17;
                case GodotKey.F18: return OsuKey.F18;
                case GodotKey.F19: return OsuKey.F19;
                case GodotKey.F20: return OsuKey.F20;
                case GodotKey.F21: return OsuKey.F21;
                case GodotKey.F22: return OsuKey.F22;
                case GodotKey.F23: return OsuKey.F23;
                case GodotKey.F24: return OsuKey.F24;

                case GodotKey.Escape: return OsuKey.Escape;
                case GodotKey.Tab: return OsuKey.Tab;
                case GodotKey.Backspace: return OsuKey.BackSpace;
                case GodotKey.Enter: return OsuKey.Enter;
                case GodotKey.Space: return OsuKey.Space;
                case GodotKey.Insert: return OsuKey.Insert;
                case GodotKey.Delete: return OsuKey.Delete;
                case GodotKey.Home: return OsuKey.Home;
                case GodotKey.End: return OsuKey.End;
                case GodotKey.Pageup: return OsuKey.PageUp;
                case GodotKey.Pagedown: return OsuKey.PageDown;
                case GodotKey.Print: return OsuKey.PrintScreen;
                case GodotKey.Scrolllock: return OsuKey.ScrollLock;
                case GodotKey.Pause: return OsuKey.Pause;
                case GodotKey.Capslock: return OsuKey.CapsLock;
                case GodotKey.Numlock: return OsuKey.NumLock;
                case GodotKey.Clear: return OsuKey.Clear;
                case GodotKey.Menu: return OsuKey.Menu;

                case GodotKey.Left: return OsuKey.Left;
                case GodotKey.Up: return OsuKey.Up;
                case GodotKey.Right: return OsuKey.Right;
                case GodotKey.Down: return OsuKey.Down;

                case GodotKey.Shift: return rightSide ? OsuKey.ShiftRight : OsuKey.ShiftLeft;
                case GodotKey.Ctrl: return rightSide ? OsuKey.ControlRight : OsuKey.ControlLeft;
                case GodotKey.Alt: return rightSide ? OsuKey.AltRight : OsuKey.AltLeft;
                case GodotKey.Meta: return rightSide ? OsuKey.WinRight : OsuKey.WinLeft;

                case GodotKey.Apostrophe: return OsuKey.Quote;
                case GodotKey.Comma: return OsuKey.Comma;
                case GodotKey.Minus: return OsuKey.Minus;
                case GodotKey.Period: return OsuKey.Period;
                case GodotKey.Slash: return OsuKey.Slash;
                case GodotKey.Semicolon: return OsuKey.Semicolon;
                case GodotKey.Equal: return OsuKey.Plus;
                case GodotKey.Bracketleft: return OsuKey.BracketLeft;
                case GodotKey.Backslash: return OsuKey.BackSlash;
                case GodotKey.Bracketright: return OsuKey.BracketRight;
                case GodotKey.Quoteleft: return OsuKey.Tilde;
                case GodotKey.Section: return OsuKey.NonUSBackSlash;

                case GodotKey.KpMultiply: return OsuKey.KeypadMultiply;
                case GodotKey.KpDivide: return OsuKey.KeypadDivide;
                case GodotKey.KpSubtract: return OsuKey.KeypadMinus;
                case GodotKey.KpAdd: return OsuKey.KeypadPlus;
                case GodotKey.KpPeriod: return OsuKey.KeypadPeriod;
                case GodotKey.KpEnter: return OsuKey.KeypadEnter;
                case GodotKey.Kp0: return OsuKey.Keypad0;
                case GodotKey.Kp1: return OsuKey.Keypad1;
                case GodotKey.Kp2: return OsuKey.Keypad2;
                case GodotKey.Kp3: return OsuKey.Keypad3;
                case GodotKey.Kp4: return OsuKey.Keypad4;
                case GodotKey.Kp5: return OsuKey.Keypad5;
                case GodotKey.Kp6: return OsuKey.Keypad6;
                case GodotKey.Kp7: return OsuKey.Keypad7;
                case GodotKey.Kp8: return OsuKey.Keypad8;
                case GodotKey.Kp9: return OsuKey.Keypad9;

                case GodotKey.Volumedown: return OsuKey.VolumeDown;
                case GodotKey.Volumemute: return OsuKey.Mute;
                case GodotKey.Volumeup: return OsuKey.VolumeUp;
                case GodotKey.Mediaplay: return OsuKey.PlayPause;
                case GodotKey.Mediastop: return OsuKey.Stop;
                case GodotKey.Mediaprevious: return OsuKey.TrackPrevious;
                case GodotKey.Medianext: return OsuKey.TrackNext;
                case GodotKey.Standby: return OsuKey.Sleep;

                default: return OsuKey.Unknown;
            }
        }

        public static bool TryMapMouseButton(GodotMouseButton button, out OsuMouseButton osuButton)
        {
            switch (button)
            {
                case GodotMouseButton.Left:
                    osuButton = OsuMouseButton.Left;
                    return true;

                case GodotMouseButton.Right:
                    osuButton = OsuMouseButton.Right;
                    return true;

                case GodotMouseButton.Middle:
                    osuButton = OsuMouseButton.Middle;
                    return true;

                case GodotMouseButton.Xbutton1:
                    osuButton = OsuMouseButton.Button1;
                    return true;

                case GodotMouseButton.Xbutton2:
                    osuButton = OsuMouseButton.Button2;
                    return true;

                default:
                    osuButton = default;
                    return false;
            }
        }

        public static bool TryMapJoyButton(JoyButton button, out JoystickButton osuButton)
        {
            switch (button)
            {
                case JoyButton.A: osuButton = JoystickButton.GamePadA; return true;
                case JoyButton.B: osuButton = JoystickButton.GamePadB; return true;
                case JoyButton.X: osuButton = JoystickButton.GamePadX; return true;
                case JoyButton.Y: osuButton = JoystickButton.GamePadY; return true;
                case JoyButton.Back: osuButton = JoystickButton.GamePadBack; return true;
                case JoyButton.Guide: osuButton = JoystickButton.GamePadGuide; return true;
                case JoyButton.Start: osuButton = JoystickButton.GamePadStart; return true;
                case JoyButton.LeftStick: osuButton = JoystickButton.GamePadLeftStick; return true;
                case JoyButton.RightStick: osuButton = JoystickButton.GamePadRightStick; return true;
                case JoyButton.LeftShoulder: osuButton = JoystickButton.GamePadLeftShoulder; return true;
                case JoyButton.RightShoulder: osuButton = JoystickButton.GamePadRightShoulder; return true;
                case JoyButton.DpadUp: osuButton = JoystickButton.GamePadDPadUp; return true;
                case JoyButton.DpadDown: osuButton = JoystickButton.GamePadDPadDown; return true;
                case JoyButton.DpadLeft: osuButton = JoystickButton.GamePadDPadLeft; return true;
                case JoyButton.DpadRight: osuButton = JoystickButton.GamePadDPadRight; return true;
                default:
                    int index = (int)button;
                    if (index >= 0 && index < 64)
                    {
                        osuButton = JoystickButton.FirstButton + index;
                        return true;
                    }

                    osuButton = default;
                    return false;
            }
        }

        public static bool TryMapJoyAxis(JoyAxis axis, out JoystickAxisSource osuAxis)
        {
            switch (axis)
            {
                case JoyAxis.LeftX: osuAxis = JoystickAxisSource.GamePadLeftStickX; return true;
                case JoyAxis.LeftY: osuAxis = JoystickAxisSource.GamePadLeftStickY; return true;
                case JoyAxis.RightX: osuAxis = JoystickAxisSource.GamePadRightStickX; return true;
                case JoyAxis.RightY: osuAxis = JoystickAxisSource.GamePadRightStickY; return true;
                case JoyAxis.TriggerLeft: osuAxis = JoystickAxisSource.GamePadLeftTrigger; return true;
                case JoyAxis.TriggerRight: osuAxis = JoystickAxisSource.GamePadRightTrigger; return true;
                default:
                    int idx = (int)axis;
                    if (idx >= 0 && idx < (int)JoystickAxisSource.AxisCount)
                    {
                        osuAxis = JoystickAxisSource.Axis1 + idx;
                        return true;
                    }

                    osuAxis = default;
                    return false;
            }
        }

        public static bool TryMapTouchSource(int index, out TouchSource source)
        {
            if (index >= 0 && index <= (int)TouchSource.Touch10)
            {
                source = TouchSource.Touch1 + index;
                return true;
            }

            source = default;
            return false;
        }
    }

    public sealed class GodotReadableKeyCombinationProvider : ReadableKeyCombinationProvider
    {
        protected override string GetReadableKey(InputKey key)
        {
            if (tryGetPhysicalGodotKey(key, out GodotKey physicalKey))
            {
                GodotKey logicalKey = DisplayServer.KeyboardGetKeycodeFromPhysical(physicalKey);
                if (logicalKey != GodotKey.None)
                {
                    string label = OS.GetKeycodeString(logicalKey);
                    if (!string.IsNullOrEmpty(label))
                        return label;
                }
            }

            return base.GetReadableKey(key);
        }

        private static bool tryGetPhysicalGodotKey(InputKey key, out GodotKey godotKey)
        {
            if (key >= InputKey.A && key <= InputKey.Z)
            {
                godotKey = GodotKey.A + (key - InputKey.A);
                return true;
            }

            if (key >= InputKey.Number0 && key <= InputKey.Number9)
            {
                godotKey = GodotKey.Key0 + (key - InputKey.Number0);
                return true;
            }

            switch (key)
            {
                case InputKey.Quote: godotKey = GodotKey.Apostrophe; return true;
                case InputKey.Comma: godotKey = GodotKey.Comma; return true;
                case InputKey.Minus: godotKey = GodotKey.Minus; return true;
                case InputKey.Period: godotKey = GodotKey.Period; return true;
                case InputKey.Slash: godotKey = GodotKey.Slash; return true;
                case InputKey.Semicolon: godotKey = GodotKey.Semicolon; return true;
                case InputKey.Plus: godotKey = GodotKey.Equal; return true;
                case InputKey.BracketLeft: godotKey = GodotKey.Bracketleft; return true;
                case InputKey.BackSlash: godotKey = GodotKey.Backslash; return true;
                case InputKey.BracketRight: godotKey = GodotKey.Bracketright; return true;
                case InputKey.Tilde: godotKey = GodotKey.Quoteleft; return true;
                default:
                    godotKey = GodotKey.None;
                    return false;
            }
        }
    }
}
