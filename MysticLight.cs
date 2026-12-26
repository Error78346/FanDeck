using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FanDeck;

/// <summary>
/// MSI Mystic Light "185-byte" USB controller (MSI 1462:7C95, B550M PRO-VDH WIFI), driven in per-LED
/// direct mode. Protocol facts follow OpenRGB's MSIMotherboard185Controller (GPL); this is an
/// independent implementation that only writes the packets the board's own software sends.
/// </summary>
public sealed class MysticLight185 : IDisposable
{
    public const ushort Vid = 0x1462;
    public static readonly ushort[] Pids = { 0x7C95 };

    // Per-LED layout for this board: 6 onboard LEDs, no JPIPE, 2 JRGB, then 40+40 sync slots.
    const int OnboardLeds = 6, JrgbCount = 2, SyncRainbowLeds = 40;
    public const int Jrainbow1Max = 200, Jrainbow2Max = 240;
    const int PerLedLeds = 240, PerLedLen = 5 + PerLedLeds * 3; // 0x53 report: 725 bytes
    const int ConfigLen = 185;                                  // 0x52 report

    SafeFileHandle? _h;
    int _featureLen;
    public string? Path { get; private set; }
    public bool IsOpen => _h is { IsInvalid: false, IsClosed: false };

    // --- discovery / open ----------------------------------------------------------

    public static string? Find()
    {
        foreach (var p in Hid.DevicePaths())
        {
            var lp = p.ToLowerInvariant();
            if (!lp.Contains($"vid_{Vid:x4}")) continue;
            if (Pids.Any(pid => lp.Contains($"pid_{pid:x4}"))) return p;
        }
        return null;
    }

    public bool Open()
    {
        Close();
        Path = Find();
        if (Path == null) return false;
        var h = Hid.CreateFile(Path, Hid.GENERIC_READ | Hid.GENERIC_WRITE, Hid.FILE_SHARE_READ | Hid.FILE_SHARE_WRITE,
            IntPtr.Zero, Hid.OPEN_EXISTING, 0, IntPtr.Zero);
        if (h.IsInvalid) { h.Dispose(); return false; }
        _featureLen = PerLedLen;
        if (Hid.HidD_GetPreparsedData(h, out var pd))
        {
            try { if (Hid.HidP_GetCaps(pd, out var caps) == Hid.HIDP_STATUS_SUCCESS && caps.FeatureReportByteLength > 0) _featureLen = caps.FeatureReportByteLength; }
            finally { Hid.HidD_FreePreparsedData(pd); }
        }
        _h = h;
        return true;
    }

    public void Close() { try { _h?.Dispose(); } catch { } _h = null; }
    public void Dispose() => Close();

    // Windows wants feature buffers the size of the longest feature report (as hidapi does).
    bool SetFeature(byte[] report)
    {
        if (!IsOpen) return false;
        var buf = report.Length >= _featureLen ? report : new byte[_featureLen];
        if (!ReferenceEquals(buf, report)) Buffer.BlockCopy(report, 0, buf, 0, report.Length);
        return Hid.HidD_SetFeature(_h!, buf, buf.Length);
    }

    /// <summary>Current configuration report (0x52), or null if the read failed.</summary>
    public byte[]? ReadConfig()
    {
        if (!IsOpen) return null;
        var buf = new byte[Math.Max(_featureLen, ConfigLen)];
        buf[0] = 0x52;
        return Hid.HidD_GetFeature(_h!, buf, buf.Length) ? buf : null;
    }

    /// <summary>True if the controller is still in direct mode (it drops out after power loss, e.g. hibernation).</summary>
    public static bool InDirectMode(byte[] config) => config.Length > 74 && config[74] == 0x25;

    // --- direct mode ------------------------------------------------------------------

    /// <summary>
    /// "Sync" mode packs both JRAINBOW headers into the one onboard packet (40 LEDs each max);
    /// with longer strips each JRAINBOW header gets its own packet.
    /// </summary>
    public static bool UseSync(int jr1, int jr2) => jr1 <= SyncRainbowLeds && jr2 <= SyncRainbowLeds;

    public bool EnableDirect(bool sync) => SetFeature(EnableMessage(sync));

    static byte[] EnableMessage(bool sync)
    {
        var b = new byte[ConfigLen];
        b[0] = 0x52;
        void Zone(int off, byte effect, byte speedBright, byte colorFlags) { b[off] = effect; b[off + 4] = speedBright; b[off + 8] = colorFlags; }
        Zone(1, 0x01, 0x08, 0x80);                                   // JRGB1
        Zone(11, 0x01, 0x2A, 0x80);                                  // JPIPE1
        Zone(21, 0x01, 0x2A, 0x80);                                  // JPIPE2
        Zone(31, sync ? (byte)0x01 : (byte)0x25, 0x29, 0x80);         // JRAINBOW1
        b[41] = sync ? (byte)SyncRainbowLeds : (byte)Jrainbow1Max;
        Zone(42, sync ? (byte)0x01 : (byte)0x25, 0x29, 0x80);         // JRAINBOW2
        b[52] = sync ? (byte)SyncRainbowLeds : (byte)Jrainbow2Max;
        b[53] = 0x01; b[57] = 0x29; b[58] = 0x00; b[61] = 0x82; b[63] = 0x78; // JCORSAIR (unused here)
        Zone(64, 0x01, 0x28, 0x80);                                  // JCORSAIR outer LL120
        // Onboard zone 0 is the master: direct mode, synced to JRGB/JPIPE (and JRAINBOW in sync mode).
        Zone(74, 0x25, 0x29 | 0x80, sync ? (byte)0xBF : (byte)0xB1);
        for (int i = 1; i <= 9; i++) Zone(74 + i * 10, 0x01, 0x28, 0x80); // onboard 1..9
        Zone(174, 0x01, 0x2A, 0x80);                                 // JRGB2
        b[184] = 0;                                                  // don't save to flash
        return b;
    }

    static byte[] PerLedPacket(byte hdr1, byte hdr2)
    {
        var p = new byte[PerLedLen];
        p[0] = 0x53; p[1] = 0x25; p[2] = hdr1; p[3] = hdr2; p[4] = 0x00;
        return p;
    }

    static void Put(byte[] p, int led, Rgb c)
    {
        int o = 5 + led * 3;
        if (o + 2 >= p.Length) return;
        p[o] = c.R8; p[o + 1] = c.G8; p[o + 2] = c.B8;
    }

    /// <summary>Send one frame. Arrays may be shorter than the header's LED count.</summary>
    public bool SendFrame(Rgb[] onboard, Rgb jrgb1, Rgb jrgb2, Rgb[] jr1, Rgb[] jr2, bool sync)
    {
        var main = PerLedPacket(0x06, 0x00);
        for (int i = 0; i < Math.Min(OnboardLeds, onboard.Length); i++) Put(main, i, onboard[i]);
        Put(main, OnboardLeds, jrgb1);
        Put(main, OnboardLeds + 1, jrgb2);
        if (sync)
        {
            int s1 = OnboardLeds + JrgbCount, s2 = s1 + SyncRainbowLeds;
            for (int i = 0; i < Math.Min(SyncRainbowLeds, jr1.Length); i++) Put(main, s1 + i, jr1[i]);
            for (int i = 0; i < Math.Min(SyncRainbowLeds, jr2.Length); i++) Put(main, s2 + i, jr2[i]);
            return SetFeature(main);
        }
        var p1 = PerLedPacket(0x04, 0x00);
        for (int i = 0; i < Math.Min(Jrainbow1Max, jr1.Length); i++) Put(p1, i, jr1[i]);
        var p2 = PerLedPacket(0x04, 0x01);
        for (int i = 0; i < Math.Min(Jrainbow2Max, jr2.Length); i++) Put(p2, i, jr2[i]);
        bool ok = SetFeature(p1); Thread.Sleep(13);
        ok &= SetFeature(p2); Thread.Sleep(13);
        return SetFeature(main) && ok;
    }
}

/// <summary>Minimal Win32 HID access (works from a service, no driver needed).</summary>
static class Hid
{
    public const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
    public const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;
    public const int HIDP_STATUS_SUCCESS = 0x00110000;
    const int DIGCF_PRESENT = 0x2, DIGCF_DEVICEINTERFACE = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    public struct HIDP_CAPS
    {
        public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices,
            NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices,
            NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }

    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("hid.dll", SetLastError = true)] public static extern bool HidD_SetFeature(SafeFileHandle h, byte[] buf, int len);
    [DllImport("hid.dll", SetLastError = true)] public static extern bool HidD_GetFeature(SafeFileHandle h, byte[] buf, int len);
    [DllImport("hid.dll")] public static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr pd);
    [DllImport("hid.dll")] public static extern bool HidD_FreePreparsedData(IntPtr pd);
    [DllImport("hid.dll")] public static extern int HidP_GetCaps(IntPtr pd, out HIDP_CAPS caps);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr SetupDiGetClassDevs(ref Guid cls, IntPtr enumerator, IntPtr hwnd, int flags);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid cls, int index, ref SP_DEVICE_INTERFACE_DATA data);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, int size, out int required, IntPtr devInfo);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    /// <summary>Device paths for an interface class (default: HID).</summary>
    public static List<string> DevicePaths(Guid? interfaceClass = null)
    {
        var list = new List<string>();
        HidD_GetHidGuid(out var guid);
        if (interfaceClass is Guid wanted) guid = wanted;
        var set = SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return list;
        try
        {
            var data = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            for (int i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, i, ref data); i++)
            {
                SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out int need, IntPtr.Zero);
                if (need <= 0) continue;
                var buf = Marshal.AllocHGlobal(need);
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6); // cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA_W
                    if (SetupDiGetDeviceInterfaceDetail(set, ref data, buf, need, out _, IntPtr.Zero))
                        list.Add(Marshal.PtrToStringUni(buf + 4) ?? "");
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return list;
    }
}
