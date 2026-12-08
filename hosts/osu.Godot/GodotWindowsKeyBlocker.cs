// Licensed under the MIT Licence.

using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Platform;
using osu.Game.Configuration;
using osu.Game.Screens.Play;

namespace osu.Godot
{
    /// <summary>
    /// Blocks left/right Windows keys during active gameplay on Windows when <see cref="OsuSetting.GameplayDisableWinKey"/> is enabled.
    /// Replaces <c>osu.Desktop.Windows.GameplayWinKeyBlocker</c> without SDL dependencies.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal partial class GodotWindowsKeyBlocker : Component
    {
        private Bindable<bool> disableWinKey = null!;
        private IBindable<LocalUserPlayingState> localUserPlaying = null!;
        private IBindable<bool> isActive = null!;

        [Resolved]
        private GameHost host { get; set; } = null!;

        [BackgroundDependencyLoader]
        private void load(ILocalUserPlayInfo localUserInfo, OsuConfigManager config)
        {
            localUserPlaying = localUserInfo.PlayingState.GetBoundCopy();
            localUserPlaying.BindValueChanged(_ => updateBlocking());

            isActive = host.IsActive.GetBoundCopy();
            isActive.BindValueChanged(_ => updateBlocking());

            disableWinKey = config.GetBindable<bool>(OsuSetting.GameplayDisableWinKey);
            disableWinKey.BindValueChanged(_ => updateBlocking(), true);
        }

        private void updateBlocking()
        {
            bool shouldDisable = isActive.Value && disableWinKey.Value && localUserPlaying.Value == LocalUserPlayingState.Playing;

            if (shouldDisable)
                host.InputThread.Scheduler.Add(Win32KeyboardHook.DisableWinKey);
            else
                host.InputThread.Scheduler.Add(Win32KeyboardHook.EnableWinKey);
        }

        protected override void Dispose(bool isDisposing)
        {
            if (OperatingSystem.IsWindows())
                Win32KeyboardHook.EnableWinKey();

            base.Dispose(isDisposing);
        }

        private static class Win32KeyboardHook
        {
            private delegate IntPtr LowLevelKeyboardProcDelegate(int nCode, IntPtr wParam, ref KdDllHookStruct lParam);

            private const int wh_keyboard_ll = 13;
            private const int wm_keydown = 0x0100;
            private const int wm_syskeyup = 0x0105;

            private static LowLevelKeyboardProcDelegate? hookDelegate;
            private static IntPtr hookHandle;

            [StructLayout(LayoutKind.Explicit)]
            private readonly struct KdDllHookStruct
            {
                [FieldOffset(0)]
                public readonly int VkCode;
            }

            private static IntPtr callback(int nCode, IntPtr wParam, ref KdDllHookStruct lParam)
            {
                if (nCode >= 0)
                {
                    long msg = wParam.ToInt64();
                    if (msg >= wm_keydown && msg <= wm_syskeyup && (lParam.VkCode == 0x5B || lParam.VkCode == 0x5C))
                        return new IntPtr(1);
                }

                return CallNextHookEx(IntPtr.Zero, nCode, wParam, ref lParam);
            }

            internal static void DisableWinKey()
            {
                if (hookHandle != IntPtr.Zero)
                    return;

                hookDelegate = callback;
                hookHandle = SetWindowsHookExW(wh_keyboard_ll, hookDelegate, IntPtr.Zero, 0);
            }

            internal static void EnableWinKey()
            {
                if (hookHandle == IntPtr.Zero)
                    return;

                UnhookWindowsHookEx(hookHandle);
                hookHandle = IntPtr.Zero;
                hookDelegate = null;
            }

            [DllImport("user32.dll", SetLastError = true)]
            private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelKeyboardProcDelegate lpfn, IntPtr hMod, uint dwThreadId);

            [DllImport("user32.dll", SetLastError = true)]
            private static extern bool UnhookWindowsHookEx(IntPtr hHook);

            [DllImport("user32.dll")]
            private static extern IntPtr CallNextHookEx(IntPtr hHook, int nCode, IntPtr wParam, ref KdDllHookStruct lParam);
        }
    }
}
