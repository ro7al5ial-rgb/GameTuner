using System.Runtime.InteropServices;

namespace GameTuner.Core.Platform;

/// <summary>Is this a laptop running on battery right now?</summary>
public static class Power
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;      // 0 offline, 1 online, 255 unknown
        public byte BatteryFlag;       // 128 = no system battery
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus s);

    public static bool HasBattery => GetSystemPowerStatus(out var s) && s.BatteryFlag != 128 && s.BatteryFlag != 255;

    public static bool OnBattery => GetSystemPowerStatus(out var s) && s.ACLineStatus == 0 && s.BatteryFlag != 128;
}
