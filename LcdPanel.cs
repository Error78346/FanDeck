using System.Drawing.Imaging;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace FanDeck;

/// <summary>
/// The little screen on Thermalright "Vision" coolers (USB 87AD:70DB), driven over WinUSB, which
/// Windows binds to it by itself. Protocol facts from the thermalright-trcc-linux project: a 64-byte
/// hello returns the panel type, then each frame is a 64-byte header plus a JPEG (or RGB565) image.
/// The panel falls back to its logo a couple of seconds after the last frame.
/// </summary>
public sealed class LcdPanel : IDisposable
{
    const string DeviceKey = @"SYSTEM\CurrentControlSet\Enum\USB\VID_87AD&PID_70DB";
    const int ChunkSize = 16384, MaxJpegBytes = 450_000;

    SafeFileHandle? _file;
    IntPtr _usb;
    byte _in = 0x81, _out = 0x01;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Pm { get; private set; }
    public int Sub { get; private set; }
    public bool Rgb565 => Pm is 32 or 50;
    public bool IsOpen => _usb != IntPtr.Zero;
    /// <summary>Why the last <see cref="Open"/> failed.</summary>
    public string? Error { get; private set; }

    /// <summary>Whether the screen is plugged in at all (without opening it).</summary>
    public static bool Present() => Paths().Count > 0;

    static List<string> Paths()
    {
        var list = new List<string>();
        try
        {
            using var dev = Registry.LocalMachine.OpenSubKey(DeviceKey);
            foreach (var serial in dev?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                using var par = dev!.OpenSubKey(serial + @"\Device Parameters");
                var id = par?.GetValue("DeviceInterfaceGUID") as string
                         ?? (par?.GetValue("DeviceInterfaceGUIDs") as string[])?.FirstOrDefault();
                if (Guid.TryParse(id, out var guid))
                    list.AddRange(Hid.DevicePaths(guid).Where(p => p.Contains("vid_87ad&pid_70db", StringComparison.OrdinalIgnoreCase)));
            }
        }
        catch { }
        return list.Distinct().ToList();
    }

    /// <summary>Open the screen and ask what it is. False if it isn't there or something else (TRCC) holds it.</summary>
    public bool Open()
    {
        Close();
        Error = "screen not found";
        foreach (var path in Paths())
        {
            const uint Overlapped = 0x40000000; // WinUSB insists on it
            var file = Hid.CreateFile(path, Hid.GENERIC_READ | Hid.GENERIC_WRITE, Hid.FILE_SHARE_READ | Hid.FILE_SHARE_WRITE,
                IntPtr.Zero, Hid.OPEN_EXISTING, Overlapped, IntPtr.Zero);
            if (file.IsInvalid) { Error = $"can't open it (error {Marshal.GetLastWin32Error()}): is TRCC running?"; file.Dispose(); continue; }
            if (!WinUsb_Initialize(file, out var usb)) { Error = $"WinUSB refused it (error {Marshal.GetLastWin32Error()})"; file.Dispose(); continue; }
            _file = file; _usb = usb;
            FindPipes();
            if (Handshake()) return true;
            Close();
        }
        return false;
    }

    void FindPipes()
    {
        if (!WinUsb_QueryInterfaceSettings(_usb, 0, out var itf)) return;
        for (byte i = 0; i < itf.bNumEndpoints; i++)
        {
            if (!WinUsb_QueryPipe(_usb, 0, i, out var pipe) || pipe.PipeType != 2 /* bulk */) continue;
            if ((pipe.PipeId & 0x80) != 0) _in = pipe.PipeId; else _out = pipe.PipeId;
        }
        Timeout(_in, 1000);
        Timeout(_out, 5000);
    }

    void Timeout(byte pipe, uint ms) => WinUsb_SetPipePolicy(_usb, pipe, 3 /* PIPE_TRANSFER_TIMEOUT */, 4, ref ms);

    bool Handshake()
    {
        var hello = new byte[64];
        new byte[] { 0x12, 0x34, 0x56, 0x78 }.CopyTo(hello, 0);
        hello[56] = 1;
        if (!Write(hello)) { Error = $"hello not accepted (error {Marshal.GetLastWin32Error()}, out 0x{_out:x2})"; return false; }
        var reply = new byte[1024];
        if (!WinUsb_ReadPipe(_usb, _in, reply, reply.Length, out int n, IntPtr.Zero) || n < 41 || reply[24] == 0)
        {
            Error = $"no answer to hello (error {Marshal.GetLastWin32Error()}, in 0x{_in:x2}, {n} bytes)";
            return false;
        }
        Error = null;
        Pm = reply[24]; Sub = reply[36];
        (Width, Height) = Resolution(Pm, Sub);
        return true;
    }

    static (int, int) Resolution(int pm, int sub) => (pm, sub) switch
    {
        (1, 48) => (1600, 720),
        (1, 49) => (1920, 462),
        _ => pm switch
        {
            5 or 50 => (320, 240),
            7 or 14 => (640, 480),
            9 or 11 or 20 => (854, 480),
            10 or 16 => (960, 540),
            12 => (800, 480),
            13 or 17 or 18 => (960, 320),
            15 => (640, 172),
            32 => (320, 320),
            63 or 64 => (1600, 720),
            65 or 66 => (1920, 462),
            68 => (1280, 480),
            69 => (1920, 440),
            _ => (480, 480),
        },
    };

    /// <summary>Show one picture. It must already be Width x Height.</summary>
    public bool Send(Bitmap image)
    {
        var data = Rgb565 ? ToRgb565(image) : ToJpeg(image);
        var frame = new byte[64 + data.Length];
        new byte[] { 0x12, 0x34, 0x56, 0x78 }.CopyTo(frame, 0);
        void Put(int at, int v) => BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(at), v);
        Put(4, Rgb565 ? 3 : 2);
        Put(8, Width);
        Put(12, Height);
        Put(56, 2);
        Put(60, data.Length);
        data.CopyTo(frame, 64);
        return Write(frame) && (frame.Length % 512 != 0 || WinUsb_WritePipe(_usb, _out, frame, 0, out _, IntPtr.Zero));
    }

    bool Write(byte[] data)
    {
        if (!IsOpen) return false;
        for (int at = 0; at < data.Length; at += ChunkSize)
        {
            var chunk = data.AsSpan(at, Math.Min(ChunkSize, data.Length - at)).ToArray();
            if (!WinUsb_WritePipe(_usb, _out, chunk, chunk.Length, out int sent, IntPtr.Zero) || sent != chunk.Length) return false;
        }
        return true;
    }

    static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    static byte[] ToJpeg(Bitmap image)
    {
        for (long quality = 92; ; quality -= 12)
        {
            using var ms = new MemoryStream();
            using var p = new EncoderParameters(1);
            p.Param[0] = new EncoderParameter(Encoder.Quality, quality);
            image.Save(ms, Jpeg, p);
            if (ms.Length <= MaxJpegBytes || quality <= 32) return ms.ToArray();
        }
    }

    /// <summary>Big-endian RGB565, for the two panel types that don't take JPEG.</summary>
    static byte[] ToRgb565(Bitmap image)
    {
        var bits = image.LockBits(new Rectangle(0, 0, image.Width, image.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var src = new byte[bits.Stride * image.Height];
            Marshal.Copy(bits.Scan0, src, 0, src.Length);
            var dst = new byte[image.Width * image.Height * 2];
            for (int y = 0, o = 0; y < image.Height; y++)
                for (int x = 0; x < image.Width; x++, o += 2)
                {
                    int i = y * bits.Stride + x * 4;
                    int v = ((src[i + 2] & 0xF8) << 8) | ((src[i + 1] & 0xFC) << 3) | (src[i] >> 3);
                    dst[o] = (byte)(v >> 8); dst[o + 1] = (byte)v;
                }
            return dst;
        }
        finally { image.UnlockBits(bits); }
    }

    public void Close()
    {
        if (_usb != IntPtr.Zero) { WinUsb_Free(_usb); _usb = IntPtr.Zero; }
        _file?.Dispose(); _file = null;
    }

    public void Dispose() => Close();

    // --- winusb.dll ----------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    struct InterfaceDescriptor { public byte bLength, bDescriptorType, bInterfaceNumber, bAlternateSetting, bNumEndpoints, bInterfaceClass, bInterfaceSubClass, bInterfaceProtocol, iInterface; }
    [StructLayout(LayoutKind.Sequential)]
    struct PipeInformation { public int PipeType; public byte PipeId; public ushort MaximumPacketSize; public byte Interval; }

    [DllImport("winusb.dll", SetLastError = true)] static extern bool WinUsb_Initialize(SafeFileHandle file, out IntPtr usb);
    [DllImport("winusb.dll")] static extern bool WinUsb_Free(IntPtr usb);
    [DllImport("winusb.dll", SetLastError = true)] static extern bool WinUsb_QueryInterfaceSettings(IntPtr usb, byte alternate, out InterfaceDescriptor desc);
    [DllImport("winusb.dll", SetLastError = true)] static extern bool WinUsb_QueryPipe(IntPtr usb, byte alternate, byte index, out PipeInformation pipe);
    [DllImport("winusb.dll", SetLastError = true)] static extern bool WinUsb_SetPipePolicy(IntPtr usb, byte pipe, uint policy, uint length, ref uint value);
    [DllImport("winusb.dll", SetLastError = true)] static extern bool WinUsb_ReadPipe(IntPtr usb, byte pipe, byte[] buffer, int length, out int transferred, IntPtr overlapped);
    [DllImport("winusb.dll", SetLastError = true)] static extern bool WinUsb_WritePipe(IntPtr usb, byte pipe, byte[] buffer, int length, out int transferred, IntPtr overlapped);
}
