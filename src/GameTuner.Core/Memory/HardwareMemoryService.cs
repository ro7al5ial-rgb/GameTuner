using System.Runtime.InteropServices;
using System.Text;

namespace GameTuner.Core.Memory;

public static class HardwareMemoryService
{
    public static RamHardwareInfo ReadHardwareInfo()
    {
        try
        {
            uint size = MemoryNative.GetSystemFirmwareTable(
                MemoryNative.RSMB_SIGNATURE, 0, IntPtr.Zero, 0);

            if (size == 0 || size > 4 * 1024 * 1024)
                return new RamHardwareInfo();

            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                uint written = MemoryNative.GetSystemFirmwareTable(
                    MemoryNative.RSMB_SIGNATURE, 0, buffer, size);
                if (written < 8)
                    return new RamHardwareInfo();

                byte[] raw = new byte[written];
                Marshal.Copy(buffer, raw, 0, (int)written);

                return ParseSmbiosMemoryDevices(raw);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return new RamHardwareInfo();
        }
    }

    private static RamHardwareInfo ParseSmbiosMemoryDevices(byte[] raw)
    {
        int offset = 8;
        int totalSlots = 0;
        var sticks = new List<RamStickInfo>();

        while (offset + 4 <= raw.Length)
        {
            byte type = raw[offset];
            byte length = raw[offset + 1];
            if (length < 4 || offset + length > raw.Length)
                break;

            int structEnd = offset + length;
            var strings = ReadSmbiosStrings(raw, structEnd, out int nextOffset);

            if (type == 17 && length >= 0x1B)
            {
                totalSlots++;
                ushort sizeField = BitConverter.ToUInt16(raw, offset + 0x0C);
                ulong sizeBytes = 0;

                if (sizeField == 0x7FFF && length >= 0x20)
                {
                    uint extMb = BitConverter.ToUInt32(raw, offset + 0x1C) & 0x7FFFFFFF;
                    sizeBytes = extMb * 1024UL * 1024UL;
                }
                else if (sizeField != 0 && sizeField != 0xFFFF)
                {
                    bool isKb = (sizeField & 0x8000) != 0;
                    ulong val = (ulong)(sizeField & 0x7FFF);
                    sizeBytes = isKb ? val * 1024UL : val * 1024UL * 1024UL;
                }

                if (sizeBytes > 0)
                {
                    byte memTypeCode = raw[offset + 0x12];
                    int speedMHz = BitConverter.ToUInt16(raw, offset + 0x15);
                    if (length >= 0x22)
                    {
                        int configuredSpeed = BitConverter.ToUInt16(raw, offset + 0x20);
                        if (configuredSpeed > 0 && configuredSpeed < 20000)
                            speedMHz = configuredSpeed;
                    }

                    byte locatorIdx = raw[offset + 0x10];
                    string locator = locatorIdx > 0 && locatorIdx <= strings.Count
                        ? strings[locatorIdx - 1]
                        : $"DIMM {sticks.Count + 1}";

                    sticks.Add(new RamStickInfo
                    {
                        SlotLabel = locator,
                        SizeBytes = sizeBytes,
                        SpeedMHz = speedMHz,
                        MemoryType = MapSmbiosMemoryType(memTypeCode)
                    });
                }
            }

            if (type == 127)
                break;

            offset = nextOffset;
        }

        string primaryType = sticks.FirstOrDefault(s => !string.IsNullOrEmpty(s.MemoryType))?.MemoryType ?? "RAM";
        int primarySpeed = sticks.FirstOrDefault(s => s.SpeedMHz > 0)?.SpeedMHz ?? 0;

        return new RamHardwareInfo
        {
            MemoryType = primaryType,
            SpeedMHz = primarySpeed,
            UsedSlots = sticks.Count,
            TotalSlots = Math.Max(totalSlots, sticks.Count),
            Sticks = sticks
        };
    }

    private static List<string> ReadSmbiosStrings(byte[] raw, int start, out int nextOffset)
    {
        var list = new List<string>();
        int pos = start;

        if (pos + 1 < raw.Length && raw[pos] == 0 && raw[pos + 1] == 0)
        {
            nextOffset = pos + 2;
            return list;
        }

        while (pos < raw.Length)
        {
            if (raw[pos] == 0)
            {
                nextOffset = pos + 1;
                return list;
            }

            int strStart = pos;
            while (pos < raw.Length && raw[pos] != 0)
                pos++;

            string s = Encoding.ASCII.GetString(raw, strStart, pos - strStart).Trim();
            list.Add(s);
            pos++;
        }

        nextOffset = raw.Length;
        return list;
    }

    private static string MapSmbiosMemoryType(byte code) => code switch
    {
        0x14 => "DDR",
        0x15 => "DDR2",
        0x18 => "DDR3",
        0x1A => "DDR4",
        0x1B => "LPDDR",
        0x1C => "LPDDR2",
        0x1D => "LPDDR3",
        0x1E => "LPDDR4",
        0x22 => "DDR5",
        0x23 => "LPDDR5",
        _ => "RAM"
    };
}
