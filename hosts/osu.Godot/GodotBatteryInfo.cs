// Licensed under the MIT Licence.

using System;
using System.IO;
using System.Runtime.InteropServices;
using osu.Game.Utils;

namespace osu.Godot
{
    /// <summary>
    /// SDL-free cross-platform <see cref="BatteryInfo"/> provider for <see cref="OsuGameGodot"/>.
    /// </summary>
    internal sealed class GodotBatteryInfo : BatteryInfo
    {
        public override double? ChargeLevel
        {
            get
            {
                if (OperatingSystem.IsWindows())
                {
                    if (!GetSystemPowerStatus(out var status))
                        return null;

                    // 128 = No system battery; 255 = Unknown status
                    if ((status.BatteryFlag & 128) != 0 || status.BatteryLifePercent > 100)
                        return null;

                    return status.BatteryLifePercent / 100.0;
                }

                if (OperatingSystem.IsLinux())
                    return readLinuxBatteryCapacity();

                return null;
            }
        }

        public override bool OnBattery
        {
            get
            {
                if (OperatingSystem.IsWindows())
                {
                    if (!GetSystemPowerStatus(out var status))
                        return false;

                    if ((status.BatteryFlag & 128) != 0 || status.BatteryFlag == 255)
                        return false;

                    return status.ACLineStatus == 0;
                }

                if (OperatingSystem.IsLinux())
                    return isLinuxBatteryDischarging();

                return false;
            }
        }

        private static double? readLinuxBatteryCapacity()
        {
            try
            {
                const string power_supply_root = "/sys/class/power_supply";
                if (!Directory.Exists(power_supply_root))
                    return null;

                foreach (string dir in Directory.EnumerateDirectories(power_supply_root, "BAT*"))
                {
                    string capFile = Path.Combine(dir, "capacity");
                    if (File.Exists(capFile) && int.TryParse(File.ReadAllText(capFile).Trim(), out int pct))
                        return Math.Clamp(pct, 0, 100) / 100.0;
                }
            }
            catch
            {
            }

            return null;
        }

        private static bool isLinuxBatteryDischarging()
        {
            try
            {
                const string power_supply_root = "/sys/class/power_supply";
                if (!Directory.Exists(power_supply_root))
                    return false;

                foreach (string dir in Directory.EnumerateDirectories(power_supply_root, "BAT*"))
                {
                    string statusFile = Path.Combine(dir, "status");
                    if (File.Exists(statusFile) && string.Equals(File.ReadAllText(statusFile).Trim(), "Discharging", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch
            {
            }

            return false;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);
    }
}
