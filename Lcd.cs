using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace FanDeck;

/// <summary>One number the cooler screen can show.</summary>
public record LcdReading(string Id, string Label, string Unit, float? Value, float Max);

/// <summary>Draws the cooler screen and keeps it fed: the panel drops to its logo if frames stop.</summary>
public sealed class LcdEngine : IDisposable
{
    const int MaxImageBytes = 8 * 1024 * 1024, MaxGifFrames = 90;

    readonly Func<LcdConfig> _cfg;
    readonly Func<List<LcdReading>> _readings;
    readonly Func<bool> _watched;
    readonly LcdPanel _panel = new();
    readonly Thread _thread;
    volatile bool _stop, _reinit;

    // Background picture, scaled once per image and canvas size.
    readonly List<(Bitmap Image, int Ms)> _bg = new();
    string _bgKey = "";
    int _bgFrame;
    DateTime _bgDue;

    public string Status { get; private set; } = "starting";
    public bool Connected { get; private set; }
    public bool TrccRunning { get; private set; }
    public string? Preview { get; private set; }
    public int Width => _panel.Width;
    public int Height => _panel.Height;
    public int Pm => _panel.Pm;
    public int Sub => _panel.Sub;

    public LcdEngine(Func<LcdConfig> cfg, Func<List<LcdReading>> readings, Func<bool> watched)
    {
        _cfg = cfg; _readings = readings; _watched = watched;
        _thread = new Thread(Run) { IsBackground = true, Name = "FanDeck screen" };
    }

    public void Start() => _thread.Start();

    /// <summary>Back from sleep/hibernation: the screen lost power, so open it again.</summary>
    public void Reinit() => _reinit = true;

    static string ImageFolder => Path.Combine(AppConfig.FolderPath, "lcd");

    /// <summary>Keep the picture the user chose. Returns its file name, or null if it isn't a usable image.</summary>
    public static string? SaveImage(string base64)
    {
        if (base64.Length > MaxImageBytes * 4L / 3 + 16) return null;
        try
        {
            var bytes = Convert.FromBase64String(base64);
            string ext;
            using (var ms = new MemoryStream(bytes))
            using (var img = Image.FromStream(ms))
                ext = img.RawFormat.Guid == ImageFormat.Gif.Guid ? "gif" : "img";
            Directory.CreateDirectory(ImageFolder);
            foreach (var old in Directory.GetFiles(ImageFolder, "background-*")) File.Delete(old);
            var name = $"background-{DateTime.UtcNow.Ticks:x}.{ext}";
            File.WriteAllBytes(Path.Combine(ImageFolder, name), bytes);
            return name;
        }
        catch { return null; }
    }

    void Run()
    {
        var lastOpen = DateTime.MinValue;
        var lastPreview = DateTime.MinValue;
        while (!_stop)
        {
            int wait = 500;
            try
            {
                var c = _cfg();
                if (_reinit) { _reinit = false; _panel.Close(); Thread.Sleep(2000); lastOpen = DateTime.MinValue; }

                if (!c.Enabled) { _panel.Close(); Connected = false; Status = "off"; }
                else if (!_panel.IsOpen && DateTime.UtcNow - lastOpen > TimeSpan.FromSeconds(3))
                {
                    lastOpen = DateTime.UtcNow;
                    TrccRunning = Process.GetProcesses().Any(p => p.ProcessName is "TRCC" or "USBLCD" or "USBLCDNEW");
                    if (!_panel.Open()) { Connected = false; Status = _panel.Error ?? "not connected"; }
                    else TrccRunning = false;
                }

                if (_panel.IsOpen || _watched())
                {
                    int w = _panel.Width > 0 ? _panel.Width : 480, h = _panel.Height > 0 ? _panel.Height : 480;
                    using var frame = Render(c, w, h, out int? animationMs);
                    if (animationMs is int ms) wait = ms;

                    if (_watched() && DateTime.UtcNow - lastPreview > TimeSpan.FromMilliseconds(900))
                    {
                        lastPreview = DateTime.UtcNow;
                        Preview = Thumbnail(frame);
                    }
                    if (_panel.IsOpen)
                    {
                        // Rotation is for how the cooler is mounted, so the preview above stays upright.
                        frame.RotateFlip(c.Rotate switch { 90 => RotateFlipType.Rotate90FlipNone, 180 => RotateFlipType.Rotate180FlipNone, 270 => RotateFlipType.Rotate270FlipNone, _ => RotateFlipType.RotateNoneFlipNone });
                        if (_panel.Send(frame)) { Connected = true; Status = "running"; }
                        else { Connected = false; Status = "reconnecting"; _panel.Close(); }
                    }
                }
            }
            catch (Exception ex) { Connected = false; Status = "error: " + ex.Message; _panel.Close(); wait = 1000; }
            Thread.Sleep(wait);
        }
    }

    static string Thumbnail(Bitmap frame)
    {
        double k = 280.0 / Math.Max(frame.Width, frame.Height);
        using var small = new Bitmap(frame, (int)(frame.Width * k), (int)(frame.Height * k));
        using var ms = new MemoryStream();
        small.Save(ms, ImageFormat.Jpeg);
        return "data:image/jpeg;base64," + Convert.ToBase64String(ms.ToArray());
    }

    // --- drawing -------------------------------------------------------------------

    static Color Hex(string? s, Color fallback)
    {
        try { return string.IsNullOrEmpty(s) ? fallback : ColorTranslator.FromHtml(s); }
        catch { return fallback; }
    }

    Bitmap Render(LcdConfig c, int panelW, int panelH, out int? animationMs)
    {
        bool sideways = c.Rotate is 90 or 270;
        int w = sideways ? panelH : panelW, h = sideways ? panelW : panelH;
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Hex(c.Background, Color.Black));
        animationMs = DrawBackground(g, c, w, h);

        var text = Hex(c.TextColor, Color.White);
        var accent = Hex(c.Accent, Color.LimeGreen);
        float s = Math.Min(w, h) / 480f;
        var all = _readings();
        var items = c.Items.Select(i => (Item: i, R: all.FirstOrDefault(r => r.Id == i.Sensor))).Where(x => x.R != null).Take(4).ToList();
        string Name((LcdItem Item, LcdReading? R) x) => string.IsNullOrWhiteSpace(x.Item.Label) ? x.R!.Label : x.Item.Label!;

        switch (c.Layout)
        {
            case "clock":
            {
                var now = DateTime.Now;
                Text(g, now.ToString("HH:mm"), 170 * s, text, new RectangleF(0, h * 0.18f, w, h * 0.45f));
                Text(g, now.ToString("dddd d MMMM"), 34 * s, accent, new RectangleF(0, h * 0.62f, w, h * 0.14f));
                break;
            }
            case "gauge" when items.Count > 0:
            {
                var r = items[0].R!;
                float d = Math.Min(w, h) * 0.86f, x = (w - d) / 2, y = (h - d) / 2;
                using var track = new Pen(Color.FromArgb(70, text), 28 * s) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                using var fill = new Pen(accent, 28 * s) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawArc(track, x, y, d, d, 135, 270);
                float part = Math.Clamp((r.Value ?? 0) / r.Max, 0, 1);
                if (part > 0) g.DrawArc(fill, x, y, d, d, 135, 270 * part);
                Text(g, Number(r), 150 * s, text, new RectangleF(x, y + d * 0.22f, d, d * 0.42f));
                Text(g, r.Unit, 36 * s, accent, new RectangleF(x, y + d * 0.62f, d, d * 0.12f));
                Text(g, Name(items[0]), 32 * s, text, new RectangleF(x + d * 0.2f, y + d * 0.76f, d * 0.6f, d * 0.12f));
                break;
            }
            case "sensors":
            {
                int n = items.Count;
                int cols = n <= 1 ? 1 : n == 2 ? (w > h ? 2 : 1) : (w > h * 2 ? n : 2);
                int rows = Math.Max(1, (int)Math.Ceiling(n / (double)cols));
                for (int i = 0; i < n; i++)
                {
                    float cw = w / (float)cols, ch = h / (float)rows, x = i % cols * cw, y = i / cols * ch;
                    if (n == 3 && i == 2 && cols == 2) x = (w - cw) / 2;
                    var r = items[i].R!;
                    Text(g, Name(items[i]), 30 * s, accent, new RectangleF(x + 8 * s, y + ch * 0.08f, cw - 16 * s, ch * 0.18f));
                    Text(g, Number(r) + (r.Unit == "RPM" ? "" : r.Unit == "%" ? "%" : "°"), 92 * s, text, new RectangleF(x + 4 * s, y + ch * 0.27f, cw - 8 * s, ch * 0.5f));
                    var bar = new RectangleF(x + cw * 0.14f, y + ch * 0.81f, cw * 0.72f, 10 * s);
                    using var back = new SolidBrush(Color.FromArgb(70, text));
                    using var front = new SolidBrush(accent);
                    g.FillRectangle(back, bar);
                    g.FillRectangle(front, bar.X, bar.Y, bar.Width * Math.Clamp((r.Value ?? 0) / r.Max, 0, 1), bar.Height);
                }
                break;
            }
        }

        if (c.Brightness < 100)
        {
            using var shade = new SolidBrush(Color.FromArgb((int)(255 * (100 - Math.Clamp(c.Brightness, 0, 100)) / 100), Color.Black));
            g.FillRectangle(shade, 0, 0, w, h);
        }
        return bmp;
    }

    static string Number(LcdReading r) => r.Value is float v ? Math.Round(v).ToString("0") : "–";

    /// <summary>Centred text, shrunk if it would not fit its box.</summary>
    static void Text(Graphics g, string s, float size, Color color, RectangleF box)
    {
        if (s.Length == 0) return;
        using var format = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
        using var probe = new Font("Segoe UI", size, FontStyle.Bold, GraphicsUnit.Pixel);
        var need = g.MeasureString(s, probe, int.MaxValue, format);
        float k = Math.Min(1, Math.Min(box.Width / need.Width, box.Height / need.Height));
        using var font = new Font("Segoe UI", Math.Max(6, size * k), FontStyle.Bold, GraphicsUnit.Pixel);
        using var shadow = new SolidBrush(Color.FromArgb(150, Color.Black));
        using var brush = new SolidBrush(color);
        g.DrawString(s, font, shadow, new RectangleF(box.X + 2, box.Y + 2, box.Width, box.Height), format);
        g.DrawString(s, font, brush, box, format);
    }

    int? DrawBackground(Graphics g, LcdConfig c, int w, int h)
    {
        var key = $"{c.Image}|{w}x{h}";
        if (key != _bgKey) LoadBackground(c.Image, w, h, key);
        if (_bg.Count == 0) return null;
        if (_bg.Count > 1 && DateTime.UtcNow >= _bgDue)
        {
            _bgFrame = (_bgFrame + 1) % _bg.Count;
            _bgDue = DateTime.UtcNow.AddMilliseconds(_bg[_bgFrame].Ms);
        }
        g.DrawImageUnscaled(_bg[_bgFrame % _bg.Count].Image, 0, 0);
        if (c.Layout != "picture" && c.Dim > 0)
        {
            using var shade = new SolidBrush(Color.FromArgb((int)(255 * Math.Clamp(c.Dim, 0, 100) / 100), Color.Black));
            g.FillRectangle(shade, 0, 0, w, h);
        }
        return _bg.Count > 1 ? Math.Clamp(_bg[_bgFrame].Ms, 50, 500) : null;
    }

    void LoadBackground(string? name, int w, int h, string key)
    {
        foreach (var (img, _) in _bg) img.Dispose();
        _bg.Clear(); _bgFrame = 0; _bgKey = key; _bgDue = DateTime.MinValue;
        if (string.IsNullOrEmpty(name)) return;
        try
        {
            // GetFileName: the name comes from the config, which the UI can write; never leave our folder.
            var bytes = File.ReadAllBytes(Path.Combine(ImageFolder, Path.GetFileName(name)));
            using var ms = new MemoryStream(bytes);
            using var src = Image.FromStream(ms);
            var dim = src.FrameDimensionsList.Length > 0 ? new FrameDimension(src.FrameDimensionsList[0]) : null;
            int frames = dim == null ? 1 : src.GetFrameCount(dim);
            var delays = src.PropertyIdList.Contains(0x5100) ? src.GetPropertyItem(0x5100)!.Value : null;
            int step = Math.Max(1, (int)Math.Ceiling(frames / (double)MaxGifFrames));
            float k = Math.Max(w / (float)src.Width, h / (float)src.Height); // cover, cropping the overflow
            float dw = src.Width * k, dh = src.Height * k;
            for (int i = 0; i < frames; i += step)
            {
                if (dim != null && frames > 1) src.SelectActiveFrame(dim, i);
                var scaled = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                using (var sg = Graphics.FromImage(scaled))
                {
                    sg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    sg.DrawImage(src, (w - dw) / 2, (h - dh) / 2, dw, dh);
                }
                int delay = delays != null && delays.Length >= (i + 1) * 4 ? BitConverter.ToInt32(delays, i * 4) * 10 : 100;
                _bg.Add((scaled, Math.Max(20, delay) * step));
            }
        }
        catch { }
    }

    public void Dispose()
    {
        _stop = true;
        try { _thread.Join(1500); } catch { }
        _panel.Dispose();
        foreach (var (img, _) in _bg) img.Dispose();
        _bg.Clear();
    }
}
